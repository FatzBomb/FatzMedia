/* The DJ mixer's internals, shared by mixer.c (decks, crossfader, master, cue) and
 * mic.c (microphones and their input bridges). */
#ifndef FA_MIXER_H
#define FA_MIXER_H
#include "fa_internal.h"
#include "tempo.h"

#define MIXER_MAX_DECKS 2
#define MIXER_DEZIPPER_NS 5000000
#define MIXER_SUB 16             /* gains are exact every 16 frames, linear in between */
#define ISO_LOW_HZ 250.0
#define ISO_HIGH_HZ 2500.0
#define ISO_SECTIONS 9
#define DECK_TEMPO_LATENCY_MS 60

static inline float clampf(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }
static inline float clip1(float v) { return v > 1.0f ? 1.0f : v < -1.0f ? -1.0f : v; }

enum { DL_GAIN = 0, DL_TRIM, DL_LOW, DL_MID, DL_HIGH, DL_CUE, DECK_LANES };
enum { ML_XF = 0, ML_MASTER, ML_CUE_MIX, ML_CUE_GAIN, MIX_LANES };
enum { MFX_REVERB_SIZE = 0, MFX_REVERB_DAMPING, MFX_ECHO_MS, MFX_ECHO_FEEDBACK, MFX_ECHO_TONE, MFX_COUNT };

typedef struct biquad {
    float b0, b1, b2, a1, a2;
} biquad;

/* One sample through a section (transposed direct form II). */
static inline float fa_biquad_run(const biquad* q, float* z, float x)
{
    float y = q->b0 * x + z[0];
    z[0] = q->b1 * x - q->a1 * y + z[1];
    z[1] = q->b2 * x - q->a2 * y;
    return y;
}

/* A tagged ramp on a deck or mixer lane that still owes its FA_EVENT_RAMP_DONE. At most
 * one per lane: whatever is posted next on the lane settles it (fa_mixer_lane_post). */
typedef struct fa_ramp_watch {
    int64_t id;                  /* mixer lock: the ramp's fa_param_voice.tag, 0 = none */
    int64_t tag;                 /* mixer lock: the app's fa_ramp.tag */
    fa_atomic64 done;            /* audio thread: the id of the ramp that last reached its target */
} fa_ramp_watch;

struct fa_deck {
    struct fa_mixer* mixer;
    uint32_t index;
    fa_bus* bus;                 /* its streams mix into bus->buf */
    fa_atomic_ptr stream;        /* fa_stream*; written under the mixer lock, or cleared when it leaves */
    fa_frames cue_point;         /* mixer lock; FA_FRAMES_UNSET = the stream's CUE_IN */
    fa_lane lanes[DECK_LANES];
    fa_ramp_watch ramps[DECK_LANES];
    fa_atomic32 side;            /* FA_DECK_XFADER_SIDE */
    fa_atomic_ptr tap;           /* fa_tap*, the channel meter (post fader) */
    fa_atomic32 sync_range;      /* FA_DECK_SYNC_RANGE, float bits */
    fa_atomic32 slip;            /* fa_deck_set_slip; read by its stream under its api_lock */
    /* Sync (sync.c), mixer lock: leader NULL = not synced. */
    struct fa_deck* leader;
    uint32_t sync_flags;         /* fa_sync_flags */
    double sync_factor;          /* the leader's beats per deck beat: 1, 2 (half time) or 0.5 */
    double sync_base;            /* the TEMPO sync wants, before a phase bend */
    float sync_tempo;            /* the TEMPO it set last */
    fa_stream* sync_s;           /* the deck's and the leader's streams then: a new load ends it */
    fa_stream* sync_ls;
    int settling;                /* a one-off phase pull runs (BEAT without LOCK) */
    int settled;                 /* ticks in a row within 1 ms */
    int64_t settle_end;          /* monotonic ns: the pull gives up */
    int64_t hold_until;          /* monotonic ns: not measured before a jump is heard */
    int jumping;                 /* a jump waits for its beat to be decoded */
    int jump_rev, jump_lrev;     /* ... worked out for the deck, the leader playing backwards */
    fa_frames jump_at, jump_by;
    fa_tempo_segment* segs;      /* the grid's tempo map, read into here (sync.c) */
    uint32_t segs_cap;
    /* audio thread */
    float side_w[3];             /* thru, A, B: glide between sides over 5 ms */
    float gain_in[DECK_LANES];   /* lane_gain's last dB per lane (trim, EQ), and its gain */
    float gain_out[DECK_LANES];
    int sounding;                /* its stream gave sound in the last block */
    float z[ISO_SECTIONS][2][2]; /* isolator filter memory, per section and channel */
};

/* Auto-mix (automix.c), mixer lock. */
enum { AM_WATCH = 0, AM_SCHEDULED, AM_RUNNING };
typedef struct fa_automix {
    fa_automix_options o;
    int on;
    int phase;                   /* AM_*: watching the playing deck, or a transition is on */
    int skip;                    /* fa_mixer_automix_now: start the next one now */
    uint32_t out_deck, in_deck;
    fa_stream* out_s;            /* the transition's streams (a new load cancels its events) */
    fa_stream* in_s;
    int64_t start, end;          /* device frames: the incoming deck is heard, the fade is done */
    int aligned;                 /* beat-aligned: the incoming deck is locked meanwhile */
    int swap;                    /* BASS_SWAP posted: both decks' lows are auto-mix's until done */
    float low_in, low_out;       /* their FA_DECK_EQ_LOW_DB before */
    int restore;                 /* RESTORE_TEMPO: the incoming deck glides back to restore_to when done */
    float restore_to;
    fa_time restore_ns;          /* restore_time as committed */
    fa_stream* mixed_out;        /* the last outgoing song: the idle deck still holding it is empty */
    fa_stream* warned;           /* the outgoing song DECK_EMPTY was raised for before its mix */
} fa_automix;

/* The master's alignment delay (master callback): a delay line after the limiter; a
 * change fades out, jumps and fades in. */
typedef struct fa_master_delay {
    float* buf;                  /* FA_DEVICE_CHANNELS floats per frame */
    uint32_t len;                /* a power of two */
    uint32_t pos;
    int64_t cur, want;           /* frames */
    float gain;
} fa_master_delay;

struct fa_mixer {
    fa_engine* engine;
    fa_device* device;
    fa_mutex lock;               /* API calls */
    uint32_t deck_count;
    struct fa_deck decks[MIXER_MAX_DECKS];
    fa_lane lanes[MIX_LANES];
    fa_ramp_watch ramps[MIX_LANES];
    fa_atomic32 curve;           /* fa_xfader_curve */
    float curve_w;               /* audio thread: blend toward the linear curve (0..1), glides 5 ms */
    float xf_in[2], xf_out[2];   /* audio thread: the last crossfader gains (curve blend, position -> A, B) */
    fa_cue_mode cue_mode;
    uint32_t cue_channel;
    uint32_t flags;              /* FA_MIXER_* */
    struct fa_cue_dev* cue_dev;  /* FA_CUE_DEVICE */
    /* Opening a device takes as long as the system likes (Bluetooth: seconds), so it happens
     * under these gates and never under `lock`, which every deck and mixer call takes. Taken
     * in this order, before `lock`: cue_gate, move_gate. A latency mode switch takes both and,
     * since it reopens everything, `lock` too. The counters are the calls in or before a gate:
     * fa_mixer_destroy waits for them. */
    fa_mutex move_gate;          /* the master moves, switches mode, or is about to be checked */
    fa_mutex cue_gate;           /* the headphones open or close */
    fa_atomic32 move_calls, cue_calls;
    fa_atomic32 cue_close_wanted; /* lost FA_MIXER_NO_FALLBACK headphones to close (fa_mixer_cue_tidy) */
    ma_device_id master_id;      /* the device the master is on, when master_has_id (lock) */
    int master_has_id;
    ma_device_id move_id;        /* the device it is moving to, while `moving` (lock) */
    int moving;
    fa_master_delay mdelay;      /* FA_CUE_DEVICE: the master's alignment (audio thread) */
    fa_atomic32 cue_trim;        /* FA_MIX_CUE_TRIM_MS, float bits */
    fa_atomic64 align_ns;        /* published by the audio thread: fa_mixer_latency.cue_alignment */
    fa_atomic32 align_kind;      /* fa_cue_align */
    int64_t align_now;           /* audio thread: frames, + the cue delayed, - the master */
    /* The isolator: LR4 low/high at 250 Hz (2 + 2 sections), LR4 low/high at 2.5 kHz on
     * the upper band (2 + 2), and an allpass at 2.5 kHz on the low band so the three
     * sum flat. */
    biquad lp1, hp1, lp2, hp2, ap2;
    /* audio thread */
    float master[FA_MIXER_BLOCK * FA_DEVICE_CHANNELS];
    float* cue;                  /* FA_MIXER_BLOCK stereo frames: the cue sends, scaled by (1 - mix) x gain;
                                    from cue_finish on, what the headphones get */
    float* cue_master;           /* FA_MIXER_BLOCK: mix x gain, the master's share of the cue.
                                    Both made only with a cue (cue_mode not FA_CUE_NONE) */
    fa_atomic_ptr cue_tap;       /* fa_mixer_get_cue_levels */
    /* Mics (mic.c): slots published to the audio thread, which runs them each block. */
    fa_atomic_ptr mics[FA_MIC_MAX];                   /* struct fa_mic*; changed under the lock */
    struct fa_mic* removed[FA_MIC_MAX];               /* fa_mixer_destroy's mics, freed with the mixer
                                                         (a running callback may still hold one) */
    struct fa_capture* captures;                      /* the open inputs (lock) */
    fa_atomic_ptr bus;                                /* struct fa_mic_bus*, made with the first mic (lock) */
    fa_atomic32 fx[MFX_COUNT];                        /* fa_mic_effects, float bits */
    fa_atomic32 duck_depth, duck_threshold;           /* fa_ducking, float bits */
    fa_atomic64 duck_attack, duck_hold, duck_release; /* ns */
    fa_atomic_ptr encoders;                           /* fa_enc_list* on the taps (encode.c) */
    fa_atomic_ptr check;                              /* struct fa_mic_check*: a setup check pass */
    fa_atomic32 checking;                             /* fa_mixer_measure_latency runs (set under the lock) */
    struct fa_mic* check_mic;                         /* the mic it measures, kept until it ends (lock) */
    fa_atomic32 check_mic_gone;                       /* fa_mic_remove ran on it meanwhile: the check frees it */
    struct fa_mic_check* check_now;                   /* audio thread: `check` for this block */
    uint64_t block;                                   /* audio thread: fa_mixer_process calls */
    /* Events (fa_mixer_set_event_callback), run by the event thread (fa_mixer_service). */
    fa_mutex cb_lock;
    fa_mixer_event_callback callback;
    void* callback_user;
    /* Tagged ramps, mixer lock. ramp_ev always has room for the ramps still running too
     * (reserved when they are posted), so settling one can't fail. */
    fa_mixer_event* ramp_ev;                          /* FA_EVENT_RAMP_DONE not delivered yet */
    uint32_t ramp_ev_count, ramp_ev_cap;
    uint32_t ramps_open;                              /* watches with an id */
    int64_t ramp_id;                                  /* the last id given out */
    fa_automix am;                                    /* automix.c, mixer lock */
    int64_t test_now;                                 /* tests: the time sync reads; 0 = the monotonic clock */
    int test_ticks;                                   /* tests: sync and auto-mix ticks run by hand */
    fa_atomic32 busy;                                 /* the event thread is in fa_mixer_service */
    fa_atomic32 doomed;                               /* destroyed from inside its own callback */
    fa_atomic32 refs;                                 /* fa_mixer_stream_leaving between api_lock and the mixer lock */
    int closing;                                      /* fa_mixer_destroy started (mixer lock): no more ticks */
};


/* ---- parameter lanes on the device clock (audio thread) ---- */

/* Values of `lanes` at the start and the end of [at, at + n). */
static inline void lane_span(const fa_lane* lanes, int n, int64_t clock, int64_t at, int64_t len, float* v0, float* v1)
{
    int i;
    for (i = 0; i < n; i++) {
        v0[i] = fa_lane_value_at_frame(&lanes[i].v, clock, at, 1);
        v1[i] = fa_lane_value_at_frame(&lanes[i].v, clock, at + len, 0);
    }
}

/* ---- the bridge between two clocks (bridge.c) --------------------------------------
 * One device's callback writes a ring; another device's callback reads it through the
 * varispeed resampler at the ratio of their rates, nudged so that what the bridge holds
 * stays at its target: drift between two crystals and different rates are absorbed
 * without a click. Mic inputs reach the master through one (the master reads); the
 * second-device cue leaves it through another (the master writes). Positions count
 * frames and wrap; nothing allocates or locks once it is sized. */
#define BRIDGE_CHANNELS 2

typedef struct fa_bridge {
    float* ring;                 /* BRIDGE_CHANNELS floats per frame */
    uint32_t ring_frames;        /* a power of two */
    fa_atomic32 wpos, rpos;
    fa_atomic32 overruns, underruns;
    fa_atomic64 held_ns;         /* what it holds on average (its target, less `extra`) */
    fa_atomic32 extra;           /* input frames held on top of the target: a delay (the cue's
                                    alignment), set by any thread, taken by the reader */
    fa_atomic32 reset;           /* the reader drops what is held and fills up again */
    double max_adjust;           /* the most the ratio is nudged */
    /* reader */
    fa_varispeed vs;
    uint32_t in_rate, out_rate;  /* in_rate set by the owner while no reader runs */
    double in_period, out_period;
    int primed;
    int32_t extra_now;           /* `extra` in the target */
    double nominal;              /* in_rate / out_rate */
    double base;                 /* the periods, the resampler's look-ahead and 1 ms */
    double grown;                /* added by underruns, up to BRIDGE_MAX_MS; given back slowly */
    double calm;                 /* output frames since the last underrun or give-back */
    uint32_t seen_overruns;      /* `overruns` as last seen */
    double target;               /* base + grown + extra_now */
    double avg;                  /* the fill, smoothed over about a second */
} fa_bridge;

fa_result fa_bridge_init(fa_bridge* b, double max_adjust);
void fa_bridge_free(fa_bridge* b);
/* Owner, while no reader runs: a ring of at least `seconds` at `in_rate`, and the
 * resampler's buffer for reads of up to FA_MIXER_BLOCK frames at `out_rate`. */
fa_result fa_bridge_size(fa_bridge* b, uint32_t in_rate, uint32_t out_rate, double seconds);
/* Owner, while no reader runs (a writer may): the resampler's buffer for another out_rate. */
fa_result fa_bridge_reserve(fa_bridge* b, uint32_t out_rate);
/* Writer: room for up to `n` frames from position *out_w (fewer when full: an overrun). */
static inline uint32_t fa_bridge_space(fa_bridge* b, uint32_t n, uint32_t* out_w)
{
    uint32_t w = (uint32_t)fa_load32(&b->wpos), r = (uint32_t)fa_load32(&b->rpos), space = b->ring_frames - (w - r);
    if (n > space) {
        fa_fetch_add32(&b->overruns, 1);
        n = space;
    }
    *out_w = w;
    return n;
}
static inline float* fa_bridge_frame(fa_bridge* b, uint32_t pos)
{
    return b->ring + (size_t)(pos & (b->ring_frames - 1)) * BRIDGE_CHANNELS;
}
static inline void fa_bridge_commit(fa_bridge* b, uint32_t w, uint32_t n) { fa_store32(&b->wpos, (int32_t)(w + n)); }
void fa_bridge_write(fa_bridge* b, const float* frames, uint32_t n);
/* Reader: `frames` (at most FA_MIXER_BLOCK) at out_rate into `out`; what it can't give is
 * silence. The periods are the writer's (input frames) and the reader's (output frames),
 * 0 = unknown. `hold` keeps the ratio at the nominal one (a setup check timing the input:
 * a drift correction would bend the delay it measures). Returns the frames given. */
int64_t fa_bridge_pull(fa_bridge* b, float* out, uint32_t frames, uint32_t out_rate, double in_period,
                       double out_period, int hold);
/* Reader side or owner: input frames held now (ring plus resampler). */
double fa_bridge_fill(fa_bridge* b);

/* ---- mics (mic.c) ---------------------------------------------------------------
 * An input device, shared by the mics that read it. Its callback copies the two
 * channels the mics want ("lanes") into its bridge; the master callback takes them out. */
#define CAPTURE_LANES BRIDGE_CHANNELS
#define CAPTURE_LANE_ALL (-1)    /* every channel summed */
#define CAPTURE_LANE_FREE (-2)

typedef struct fa_capture {
    struct fa_capture* next;     /* the mixer's captures (mixer lock) */
    struct fa_mixer* mixer;
    char* id;                    /* as asked for; "" = the default input */
    ma_device device;
    int device_ok;
    int users;                   /* mics on it (mixer lock) */
    int os_processing;           /* FA_MIC_OS_PROCESSING of the mic that opened it */
    int test_owned;              /* fa_mic_test_take_over: the test is its input */
    int mode_lost;               /* lost by the latency switch in progress (mixer lock): opened
                                    again if the switch falls back to the old mode */
    int lane_users[CAPTURE_LANES];  /* mics reading each lane (mixer lock) */
    uint32_t channels, rate;     /* the input as opened */
    fa_atomic32 lane_src[CAPTURE_LANES];  /* the channel each lane carries, or CAPTURE_LANE_* */
    fa_bridge br;                /* written by the input callback, read by the master callback */
    fa_atomic32 stopping;        /* fa_mic_remove or a test is stopping it: not a loss */
    fa_atomic32 lost;            /* 1 = gone (each mic reports it once: lost_reported) */
    fa_atomic64 lost_at;         /* when `lost` was set (fa_monotonic_ns) */
    fa_atomic64 input_ns;        /* the input buffer the OS reported */
    /* master callback */
    uint64_t pulled;             /* fa_mixer.block of the last pull, + 1 */
    float out[FA_MIXER_BLOCK * CAPTURE_LANES];
} fa_capture;

/* ---- the second-device cue (cue.c) -------------------------------------------------
 * The master callback lays the cue out into a bridge; the headphones' callback reads it.
 * Made once with the mixer (FA_CUE_DEVICE) and kept: only the device opens and closes. */
/* Headphones as opened: made and closed under cue_gate, heard while `live`. */
typedef struct fa_cue_out {
    ma_device device;
    struct fa_cue_dev* cue;
    fa_atomic32 live;            /* the headphones of the mixer: its callback reads the cue (silence before) */
    fa_atomic32 stopping;        /* closing it: not a loss */
    fa_atomic32 lost;            /* it stopped by itself, live or not yet */
} fa_cue_out;

typedef struct fa_cue_dev {
    struct fa_mixer* mixer;
    fa_cue_out* out;             /* the open headphones, or NULL; changed under cue_gate and the mixer lock */
    int test_owned;              /* fa_mixer_test_cue_take_over: the test reads it */
    int lost_reported;           /* FA_EVENT_CUE_LOST raised (mixer lock) */
    ma_device_id id;             /* the headphones asked for, when has_id (else the default output); mixer lock */
    int has_id;
    ma_device_id opening_id;     /* the ones being opened, while `opening`: not for the master either (mixer lock) */
    int opening;
    int closed;                  /* fa_mixer_close_cue_device: only fa_mixer_set_cue_device opens it (mixer lock) */
    fa_bridge br;                /* read by `out`'s callback alone */
    fa_atomic32 lost;
    fa_atomic32 running;         /* the headphones are open: the master lines up with them */
    fa_atomic32 rate, period;    /* the headphones as opened (frames, at their rate) */
    fa_atomic64 os_ns;           /* their buffer, as the OS reports it */
} fa_cue_dev;

enum { MIC_GAIN = 0, MIC_MUTE, MIC_PAN, MIC_MONITOR, MIC_LOW_CUT, MIC_REVERB, MIC_ECHO, MIC_LANES };

/* What the mics share (mic_fx.c): the bus they add into, the effects and the ducker.
 * Made with the mixer's first mic, at the device's rate, and kept until the mixer goes,
 * so the effects' tails ring out after a mic is removed. Audio thread only. */
#define ECHO_MAX_MS 1000.0
typedef struct fa_mic_bus {
    float vox[FA_MIXER_BLOCK * FA_DEVICE_CHANNELS];    /* into the master: heard mics and the returns */
    float dry[FA_MIXER_BLOCK * FA_DEVICE_CHANNELS];    /* mics with monitor off (the vocals tap only) */
    float rsend[FA_MIXER_BLOCK * FA_DEVICE_CHANNELS];  /* into the reverb */
    float esend[FA_MIXER_BLOCK];                       /* into the echo */
    float duck[FA_MIXER_BLOCK];                        /* the hosts' voice, then the ducker's dB */
    uint32_t rate;
    int hosts;                   /* host mics this block */
    fa_midi_fx* reverb;
    float* echo;                 /* the echo's delay line */
    uint32_t echo_len, echo_pos;
    double echo_delay;           /* frames, gliding to the set time */
    float echo_fb, echo_lp;      /* the feedback (gliding) and its tone filter's state */
    int echo_idle;
    int64_t echo_quiet;          /* frames since its input was non-zero or its output audible */
    float duck_env, duck_db;     /* the hosts' level follower; the music's gain now */
    int64_t duck_hold;
} fa_mic_bus;

struct fa_mic {
    float buf[FA_MIXER_BLOCK * FA_DEVICE_CHANNELS];   /* first: aligned as the EQ's vector loads want */
    struct fa_mixer* mixer;
    uint32_t index;              /* its slot */
    fa_capture* cap;
    int lane;
    uint32_t flags;
    int lost_reported;           /* FA_EVENT_INPUT_LOST raised (mixer lock) */
    fa_lane lanes[MIC_LANES];
    fa_atomic32 gate_db;         /* float bits */
    fa_eq_shared eq;
    fa_atomic_ptr tap;           /* fa_tap*, the meter */
    /* audio thread */
    fa_eq_state eq_st;
    biquad hp;                   /* the low cut */
    float hp_z[2];
    float env;                   /* the gate's level follower */
    float gate;                  /* the gate's gain, 0..1 */
    int64_t gate_hold;           /* frames the gate stays open below its close level */
    int64_t warm;                /* frames of silence before it fades in */
    float fade;                  /* the fade-in, 0..1 */
    fa_atomic64 measured[3];     /* mic to speaker per fa_latency_mode, from the setup check; 0 = not measured */
};

/* A pass of the setup check (mic_check.c): `signal` plays after the limiter, from
 * `fade` frames after the block it begins on (t0), while `mic`'s input is recorded into
 * `rec`; the music fades out before and back after. */
#define FA_CHECK_UNSET INT64_MIN
typedef struct fa_mic_check {
    struct fa_mic* mic;
    const float* signal;
    int64_t signal_len;
    float* rec;
    int64_t rec_len;
    int64_t fade;
    int64_t t0;                  /* audio thread */
    fa_atomic32 done;            /* the music is back: the pass is over */
} fa_mic_check;
/* Audio thread: the mic's bridged input (lane `lane` of CAPTURE_LANES), and the master
 * after the limiter. */
void fa_mic_check_record(fa_mic_check* k, const float* in, int lane, uint32_t frames, int64_t clock);
void fa_mic_check_render(fa_mic_check* k, float* master, uint32_t frames, int64_t clock);

/* FA_MIXER_NO_FALLBACK: the master and the headphones play on their own devices or not at all. */
static inline int fa_mixer_pinned(const struct fa_mixer* m) { return (m->flags & FA_MIXER_NO_FALLBACK) != 0; }

/* cue.c */
fa_result fa_mixer_cue_create(struct fa_mixer* m, const char* id);   /* fa_mixer_create */
void fa_mixer_cue_free(struct fa_mixer* m);                           /* the device closes */
void fa_mixer_cue_reopen(struct fa_mixer* m, fa_latency_mode mode);  /* master closed, cue_gate and mixer lock */
/* Around everything that opens or closes the headphones (cue_gate), outside the mixer lock.
 * The mixer may be gone after fa_mixer_cue_leave. */
void fa_mixer_cue_enter(struct fa_mixer* m);
void fa_mixer_cue_leave(struct fa_mixer* m);
/* Event thread, no lock held: closes lost headphones, or leaves it to the call that has cue_gate. */
void fa_mixer_cue_tidy(struct fa_mixer* m);
/* The same for the master (move_gate). */
void fa_mixer_move_enter(struct fa_mixer* m);
void fa_mixer_move_leave(struct fa_mixer* m);
/* Master callback, FA_CUE_DEVICE: the cue (m->cue, finished) into the bridge, the alignment,
 * and the master's delay on `master` in place. */
void fa_mixer_cue_render(struct fa_mixer* m, fa_device* dev, float* master, uint32_t frames);
/* fa_mixer_get_latency: the cue's latency, the alignment, its kind. */
void fa_mixer_cue_latency(struct fa_mixer* m, fa_time* cue, fa_time* alignment, int32_t* kind);
/* fa_mixer_service, mixer lock: whether a loss is to be reported (once). With
 * FA_MIXER_NO_FALLBACK it also closes the lost headphones. */
int fa_mixer_cue_take_loss(struct fa_mixer* m);

/* mixer.c: wait until no mixer callback runs (returns at once on the event thread). */
void fa_mixer_wait_callbacks(struct fa_mixer* m);
/* After fa_mixer_service: lets go of fa_mixer_hold (frees a mixer its callback destroyed). */
void fa_mixer_release(struct fa_mixer* m);

/* ---- sync and auto-mix (sync.c, automix.c), event thread and API, mixer lock ---- */
#define MIXER_TICK_NS 50000000   /* sync locks and auto-mix look 20 times a second */
/* Every command for a deck's lane (d) or the mixer's own (d NULL) goes through here: it
 * settles the tagged ramp the command replaces. `ramp` 1 = a ramp (`tag` 0 = no event), 0 =
 * a set; `at` as in fa_lane_post. FA_ERROR_OUT_OF_MEMORY (tagged ramps only) changes
 * nothing. Mixer lock. */
fa_result fa_mixer_lane_post(struct fa_mixer* m, struct fa_deck* d, int lane, float target, int64_t ns,
                             const fa_shape* shape, int ramp, int64_t at, int64_t tag);
/* Event thread, mixer lock: settles the ramps that reached their targets and moves up to
 * `max` ramp events to ev[]. Returns how many. */
uint32_t fa_mixer_take_ramps(struct fa_mixer* m, fa_mixer_event* ev, uint32_t max);

#define MIXER_EVENTS_MAX (FA_MIC_MAX + 9)
/* A deck's grid as read from its stream, in grid frames (scale = grid frames per source frame). */
typedef struct fa_grid_view {
    fa_beat_grid g;
    const fa_tempo_segment* segs;
    uint32_t n;
    double scale;
} fa_grid_view;
/* What a deck plays, as heard at monotonic time `now`. */
typedef struct fa_deck_now {
    fa_stream* s;
    fa_grid_view v;
    double sr;                   /* the stream's rate */
    double src;                  /* heard source frame */
    double tempo, rate;          /* FA_PARAM_TEMPO and FA_PARAM_RATE as set */
    double beat;                 /* heard position in beats */
    double grid_bpm;             /* the grid's tempo there */
    double bpm;                  /* heard: grid_bpm x tempo x rate */
    int32_t state;               /* fa_stream_state */
    int32_t reversed;            /* playing backwards (fa_stream_set_reverse): its beats count down */
} fa_deck_now;
int64_t fa_mixer_now(struct fa_mixer* m);
/* The event thread looks at the mixer again at monotonic `at` (the sooner one wins). */
void fa_mixer_wake(struct fa_mixer* m, int64_t at);
/* FA_ERROR_NOT_FOUND for an empty deck or one without a grid. */
fa_result fa_deck_look(struct fa_deck* d, int64_t now, fa_deck_now* out);
double fa_grid_beat_at(const fa_grid_view* v, double frame);   /* grid frames */
double fa_grid_frame_at(const fa_grid_view* v, double beat);
/* The first downbeat at or after `beat` (bars count from bar_offset). */
double fa_grid_next_downbeat(const fa_grid_view* v, double beat);
/* The TEMPO that makes a deck of `grid_bpm` (at `rate`) heard at `bpm`, or at half or
 * double time when only that is within `range` of 1; 0 when none is. *out_factor = the
 * target's beats per deck beat. */
double fa_sync_tempo_for(double bpm, double grid_bpm, double rate, double range, double* out_factor);
/* Locks `d` to `leader` from now (TEMPO already set to `tempo`): no measuring before `hold_until`. */
void fa_deck_sync_set(struct fa_deck* d, struct fa_deck* leader, uint32_t flags, double factor, double tempo,
                      int64_t hold_until);
/* Ends a deck's sync; restore = puts back the TEMPO a phase bend moved. */
void fa_deck_sync_end(struct fa_deck* d, int restore);
/* fa_deck_load: syncs with `d` end (its stream is another now). */
void fa_deck_sync_loaded(struct fa_deck* d);
/* The cue point in force of a deck with a stream (mixer.c). */
fa_frames fa_deck_cue_point_now(struct fa_deck* d);
/* Event thread (fa_mixer_service) or a test: one look at the syncs and auto-mix; events go to ev[*n]. */
void fa_mixer_tick(struct fa_mixer* m, int64_t now, fa_mixer_event* ev, uint32_t* n);
void fa_automix_tick(struct fa_mixer* m, int64_t now, fa_mixer_event* ev, uint32_t* n, int64_t* next);
/* fa_deck_load: `s` (may be NULL) is a new song on deck `d` to auto-mix, even at an old
 * address; a transition with `d` in it is the app's now. */
void fa_automix_loaded(struct fa_mixer* m, struct fa_deck* d, fa_stream* s);
/* Tests: tick by hand at `now` (the event thread leaves the mixer's ticks alone from then
 * on), delivering the events to the callback before it returns. */
void fa_mixer_test_tick(fa_mixer* m, int64_t now);

/* mic.c, called by mixer.c. */
void fa_mixer_mics_process(struct fa_mixer* m, fa_device* dev, float* out, uint32_t frames);   /* audio thread */
void fa_mixer_mics_free(struct fa_mixer* m);       /* fa_mixer_destroy: removes every mic */
void fa_mixer_mics_free_removed(struct fa_mixer* m);   /* free_mixer: frees what fa_mixer_mics_free removed */
void fa_mixer_captures_reopen(struct fa_mixer* m, fa_latency_mode mode);   /* fa_mixer_set_latency_mode */
/* fa_mixer_set_latency_mode without the setup check's guard (mixer.c; mic_check.c uses it). */
fa_result fa_mixer_switch_latency_mode(struct fa_mixer* m, fa_latency_mode mode);
/* fa_mixer_measure_latency, start and end: sets `checking` (FA_ERROR_BUSY when a check
 * runs, FA_ERROR_INVALID_ARG when the mic is gone) and keeps the mic and its input until
 * the end, which frees them when fa_mic_remove ran meanwhile. */
fa_result fa_mixer_check_begin(struct fa_mixer* m, struct fa_mic* mic);
void fa_mixer_check_end(struct fa_mixer* m);
/* mic_fx.c */
fa_result fa_mic_bus_make(struct fa_mixer* m);     /* lock: the bus, once */
void fa_mic_bus_free(fa_mic_bus* b);
void fa_mixer_fx_defaults(struct fa_mixer* m);     /* create: effects and ducking defaults */
/* Audio thread, after the mics added into the bus: the effects, the ducking of `out`
 * (the music so far), then the mics into `out` and the vocals tap. */
void fa_mic_bus_process(struct fa_mixer* m, fa_mic_bus* b, int64_t clock, float* out, uint32_t frames);
/* Frames the vocals tap starts later by (fa_mixer_start_recording). */
int64_t fa_mixer_vocal_shift(struct fa_mixer* m);
/* encode.c: audio thread, `frames` of a tap starting at device frame `clock`. */
void fa_encode_mixer_push(struct fa_mixer* m, int tap, const float* frames, int64_t count, int64_t clock);
/* encode.c: fa_mixer_destroy: the encoders on its taps lose their source. */
void fa_encode_mixer_closing(struct fa_mixer* m);

/* RBJ cookbook sections at Q 1/sqrt(2): 0 low-pass, 1 high-pass, 2 allpass. */
biquad fa_mixer_design(int type, double hz, double rate);

/* Tests: drive a mic's input by hand. take_over stops the input device and makes the
 * bridge expect `rate` and `channels`; feed is what the input callback does; lose is
 * what the backend's notification does when the device goes away. */
void fa_mic_test_take_over(fa_mic* mic, uint32_t rate, uint32_t channels);
void fa_mic_test_feed(fa_mic* mic, const float* frames, uint32_t n);
void fa_mic_test_lose(fa_mic* mic);
void fa_mic_test_back(fa_mic* mic);    /* tests: the input came back (a reroute) */
void fa_mic_test_stats(fa_mic* mic, double* out_target, double* out_fill, int32_t* out_underruns);
/* Tests: drive the headphones by hand. take_over stops their device and makes the bridge
 * read at `rate` in periods of `period` frames, with `os_ns` as their reported latency;
 * pull is what their callback does; lose is the backend's notification. */
void fa_mixer_test_cue_take_over(fa_mixer* m, uint32_t rate, uint32_t period, fa_time os_ns);
void fa_mixer_test_cue_pull(fa_mixer* m, float* out, uint32_t frames);
void fa_mixer_test_cue_lose(fa_mixer* m);
void fa_mixer_test_cue_stats(fa_mixer* m, double* out_target, double* out_fill, int32_t* out_underruns,
                             int32_t* out_overruns);

#endif
