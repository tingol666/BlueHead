/* BlueHead bounded PCM mixer. Apache-2.0.
 * Serialized producers, one render consumer. No locks/allocation/Python in render.
 * Ring history is consumer-owned: released slots may immediately be reused.
 */
#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <stdatomic.h>
#include "audio_continuity.h"
#include "audio_quality.h"
#include "audio_timeline.h"
#include "audio_float.h"
#include "audio_resample.h"
#include "audio_format_plan.h"
#include "audio_pcm_boundary.h"
#include <emmintrin.h>
#define API __declspec(dllexport)
#define INPUTS 8
#define CAPACITY 48064u
#define TAPS 64
#define PHASES 1024
#define REPAIR_MAX_FRAMES 384u
#if ATOMIC_LLONG_LOCK_FREE != 2 || ATOMIC_INT_LOCK_FREE != 2
#error BlueHead requires lock-free atomics
#endif
typedef struct {
  CRITICAL_SECTION producer;
  float *pcm;
  /* Same capacity/publication cursor as PCM, producer writes before release.
   * Format preparation owns allocation; the render consumer never allocates. */
  uint8_t *fence;
  atomic_ullong read, write, trim, dropped, underruns, prefill;
  atomic_uint active, readers, gain, enabled, connected, epoch, drift_view;
  atomic_uint source_rate;
  atomic_ullong lifetime_revision;
  uint64_t slot_id; /* constant while published, even across a pause */
  unsigned reserved; /* lifecycle-owned source-slot reservation during add */
  atomic_uint history_need;
  uint32_t target, maximum, capacity;
  /* Producer-owned configuration always remains in 48 kHz frames. Project
   * it once per format, including after switching a device back to its old
   * sample rate. Rounding the already rounded result erodes the budget. */
  uint32_t base_target, base_maximum, base_min, base_max;
  atomic_uint continuity_mode, continuity_min, continuity_max, target_view, jitter_view;
  atomic_uint gap_owner;
  /* Consumer publication, not presentation (which includes prefill time).
   * The epoch check makes clear/format invalidate an in-flight old callback. */
  atomic_uint consumer_ready, consumer_epoch;
  atomic_uint control_generation, consumer_generation;
  /* Read cursor and future filter support form one bounded consumer view.
   * Odd publication means unavailable; workers never spin on the callback. */
  atomic_uint consumer_publication, consumer_support;
  atomic_ullong expired, presentation, deadline_searches, recovery_discarded, invalid_samples;
  atomic_ullong concealed, concealed_silence, merged, rebuffers, expanded, accelerated;
  atomic_ullong fence_reanchors;
  /* Whole source-frame obligations converted to lifetime ticks as for dropped,
   * expired and recovery_discarded, separated from actual discarded PCM.
   * Written only on a missed deadline or its settlement, never per sample. */
  atomic_ullong deadline_due, deadline_fenced, deadline_reserved;
  atomic_ullong repair_boundaries, repair_windows, repair_frames;
  /* Absolute PCM end position of the last published repair tag. This is only
   * a fast-path hint: metadata still belongs to the same write/read/epoch. */
  atomic_ullong repair_highwater;
  uint64_t last_fence;
  /* Render-owned source-position event cursor. Filter taps never advance it. */
  uint64_t repair_checked;
  uint32_t repair_remaining, repair_total, repair_waiting;
  float repair_tail[2];
  uint64_t last_arrival;
  uint32_t previous_frames, adaptive_target, starve_frames, deficit_frames;
  int capture_blocked; /* producer lock only, never touched by the render reader */
  atomic_ullong capture_zero_end;
  double jitter_peak, adaptive_decay;
  BhContinuity continuity;
  BhSourceQuality quality;
  BhAudioArrival arrival;
  BhMediaCadence cadence;
  atomic_uint interval_view;
  BhAudioClock clock;
  double deadline_debt;
  /* Render-only state. */
  uint32_t seen_epoch, history_count;
  uint64_t cursor, available;
  double rendered, presentation_fraction, concealed_total, silent_total, merged_total;
  float history[BHR_HISTORY * 2], gate;
  const float *boundary;
  uint32_t render_rate;
  int buffering, recover_late;
  double phase, drift;
} Input;
static void reset_cadence(Input *s) {
  memset(&s->cadence, 0, sizeof(s->cadence));
  atomic_store(&s->interval_view, 0);
}
/* Voice and capture PCM arrive in bursts. Keep the physical endpoint period even
 * when the bridge has to split a callback into several smaller writes. The
 * write size is also a usable lower bound without a device clock. Both paths
 * run under the same producer lock. A transient backlog decays with actual
 * PCM progress and cannot permanently grow the target. */
static void observe_pcm_unit(Input *s, uint64_t frames, int wrote) {
  if (!frames)
    return;
  uint32_t limit = atomic_load(&s->source_rate) / 25;
  uint32_t unit = frames > limit ? limit : (uint32_t)frames;
  uint32_t old = atomic_load_explicit(&s->interval_view, memory_order_relaxed);
  uint32_t decay = wrote ? (unit + 127) / 128 : 0;
  if (old > unit + decay)
    unit = old - decay;
  atomic_store_explicit(&s->interval_view, unit, memory_order_release);
}
typedef struct MixRoute MixRoute;
typedef struct {
  uint64_t slot;
  double last[2];
  uint32_t left;
} BhSpeakerEdge;
struct MixRoute {
  struct Mixer *owner;
  MixRoute *next;
  uint32_t rate, lookahead, ramp, internal;
  uint32_t repair_length;
  float repair_weight[REPAIR_MAX_FRAMES];
  double attack, release;
  BhRateKernel *kernel[INPUTS];
  int speakers;
  BhSpeakerEdge edges[INPUTS+1];
};
typedef struct Mixer {
  CRITICAL_SECTION lifecycle;
  Input input[INPUTS];
  atomic_ullong underruns;
  atomic_uint master, clock_period, clock_limit;
  atomic_int call;
  atomic_uint enhanced;
  atomic_uint native_formats, references, closing;
  atomic_ullong limited;
  BhMixQuality quality;
  double limited_total;
  MixRoute *routes, *default_route;
  uint64_t route_revision; /* lifecycle; route pointer reuse never validates a plan */
  float scratch[CAPACITY * 2], boundary[BHR_MAX_TAPS * 4];
  double accumulated[CAPACITY * 2], delayed[CAPACITY * 2];
  LARGE_INTEGER qpc_frequency;
  float sinc[PHASES + 1][TAPS];
} Mixer;
static void release_mixer(Mixer *m);
/* Nonzero typed boundaries all stop stale-presentation debt. Do not search
 * only for the original byte1: decoder repair is byte3. Eight-byte zero runs
 * keep this rare, bounded expiry scan independent of the number of tags. */
static uint64_t first_pcm_boundary(const Input *s,uint64_t begin,uint64_t count) {
  while (count) {
    uint32_t at=(uint32_t)(begin%s->capacity);
    uint32_t span=(uint32_t)(count>s->capacity-at?s->capacity-at:count), offset=0;
    const uint8_t *p=s->fence+at;
    while (span-offset>=sizeof(uint64_t)) {
      uint64_t word;memcpy(&word,p+offset,sizeof(word));
      if (word) break;
      offset+=sizeof(word);
    }
    for (;offset<span;++offset) if (p[offset]) return begin+offset;
    begin+=span;count-=span;
  }
  return UINT64_MAX;
}
/* Only call after the current output sample's future filter support has been
 * proved available. Scanning source centres, including crossed centres, makes
 * downsampling and fractional revisits consume each repair event once. */
static void repair_boundaries(Input *s,const MixRoute *route,uint64_t centre,int audible) {
  uint64_t at=s->repair_checked<s->cursor?s->cursor:s->repair_checked;
  uint32_t events=s->repair_waiting;
  s->repair_waiting=0;
  for (;at<=centre;++at)
    events+=!!(s->fence[at%s->capacity]&BH_PCM_BOUNDARY_REPAIR);
  if (events) {
    atomic_fetch_add(&s->repair_boundaries,events);
    if (audible && !s->repair_remaining && s->continuity.count &&
        !s->continuity.gap && !s->continuity.merge) {
      s->repair_total=s->repair_remaining=route->repair_length;
      s->repair_tail[0]=bhc_at(&s->continuity,1,0);
      s->repair_tail[1]=bhc_at(&s->continuity,1,1);
      atomic_fetch_add(&s->repair_windows,1);
    }
  }
  if (s->repair_checked<=centre) s->repair_checked=centre+1;
}
/* A downsample step can release centres after its last actual output. Carry
 * their event count before publishing physical read; the producer may reuse
 * those slots immediately. Do not start/count a window until a later output
 * sample really has its required support. */
static void repair_released(Input *s,uint64_t end) {
  uint64_t begin=s->repair_checked>s->cursor?s->repair_checked:s->cursor;
  for (uint64_t at=begin;at<end;++at)
    s->repair_waiting+=!!(s->fence[at%s->capacity]&BH_PCM_BOUNDARY_REPAIR);
  if(s->repair_checked<end) s->repair_checked=end;
}
static void repair_sample(Input *s,const MixRoute *route,float in[2]) {
  if (!s->repair_remaining) return;
  float alpha=route->repair_weight[s->repair_total-s->repair_remaining];
  for (unsigned ch=0;ch<2;++ch)
    in[ch]=s->repair_tail[ch]*(1-alpha)+in[ch]*alpha;
  s->repair_remaining--;
  atomic_fetch_add(&s->repair_frames,1);
}
static void consumer_publish(Input *s, unsigned epoch, unsigned generation,
                             uint32_t support, int ready) {
  atomic_fetch_add_explicit(&s->consumer_publication, 1, memory_order_acq_rel);
  atomic_store(&s->consumer_epoch, epoch);
  atomic_store(&s->consumer_generation, generation);
  atomic_store(&s->consumer_support, support);
  atomic_store_explicit(&s->read, s->cursor, memory_order_release);
  atomic_store_explicit(&s->consumer_ready, ready, memory_order_release);
  atomic_fetch_add_explicit(&s->consumer_publication, 1, memory_order_release);
}
static void route_history(Mixer *m, int index) {
  unsigned need = 32;
  for (MixRoute *r = m->routes; r; r = r->next)
    if (r->kernel[index] && r->kernel[index]->centre + 1 > need)
      need = r->kernel[index]->centre + 1;
  atomic_store(&m->input[index].history_need, need);
}
/* Control-only route registry. The source reader lease protects kernel/ring
 * replacement; all renderers still share exactly one source cursor consumer. */
static BhRateKernel *route_kernel(MixRoute *route, uint32_t rate) {
  for (int i = 0; i < INPUTS; i++)
    if (route->kernel[i] && route->kernel[i]->input_rate == rate) {
      route->kernel[i]->references++;
      return route->kernel[i];
    }
  BhRateKernel *kernel = bhr_create(rate, route->rate);
  if (kernel)
    kernel->references = 1;
  return kernel;
}
static void release_kernel(BhRateKernel *kernel) {
  if (kernel && !--kernel->references)
    bhr_free(kernel);
}
static MixRoute *route_create(Mixer *m, uint32_t rate, int internal) {
  if (!m || rate < 8000 || rate > 384000)
    return NULL;
  MixRoute *route = calloc(1, sizeof(*route));
  if (!route)
    return NULL;
  route->owner = m;
  route->internal = !!internal;
  route->rate = rate;
  route->repair_length=(rate+999u)/1000u;
  for(uint32_t n=0;n<route->repair_length;++n)
    route->repair_weight[n]=(float)(.5-.5*cos(3.14159265358979323846*n/(route->repair_length-1)));
  route->repair_weight[0]=0;route->repair_weight[route->repair_length-1]=1;
  route->lookahead = (rate * 3u + 1999u) / 2000u;
  route->ramp = (rate + 199u) / 200u;
  route->attack = exp(-1. / (.00015 * rate));
  route->release = exp(-1. / (.070 * rate));
  EnterCriticalSection(&m->lifecycle);
  if (atomic_load(&m->closing)) {
    LeaveCriticalSection(&m->lifecycle);
    free(route);
    return NULL;
  }
  for (int i = 0; i < INPUTS; i++) {
    route->kernel[i] = route_kernel(route, atomic_load(&m->input[i].source_rate));
    if (!route->kernel[i]) {
      for (int j = 0; j < i; j++)
        release_kernel(route->kernel[j]);
      LeaveCriticalSection(&m->lifecycle);
      free(route);
      return NULL;
    }
  }
  if (!internal)
    atomic_fetch_add(&m->references, 1);
  route->next = m->routes;
  m->routes = route;
  m->route_revision++;
  for (int i = 0; i < INPUTS; i++)
    route_history(m, i);
  LeaveCriticalSection(&m->lifecycle);
  return route;
}
API MixRoute *bh_mix_route_create(Mixer *m, uint32_t rate) { return route_create(m, rate, 0); }
/* Only an actual playback renderer opts in. Capture / call uplink routes and
 * the low-level mixer keep sample-immediate silence on every hard boundary. */
void bh_mix_speaker_reset(MixRoute *route) {
  memset(route->edges, 0, sizeof(route->edges));
  route->speakers = 1;
}
/* Stop/join the endpoint callback before retiring its route. The route retains
 * its mixer storage even when an exception closes the external owner first. */
API void bh_mix_route_free(MixRoute *route) {
  if (!route)
    return;
  Mixer *m = route->owner;
  EnterCriticalSection(&m->lifecycle);
  MixRoute **at = &m->routes;
  while (*at && *at != route)
    at = &(*at)->next;
  if (*at) {
    *at = route->next;
    m->route_revision++;
  }
  for (int i = 0; i < INPUTS; i++) {
    release_kernel(route->kernel[i]);
    route_history(m, i);
  }
  LeaveCriticalSection(&m->lifecycle);
  int internal = route->internal;
  free(route);
  if (!internal)
    release_mixer(m);
}
API uint32_t bh_mix_route_latency(MixRoute *route) {
  if (!route)
    return 0;
  uint32_t maximum = 0;
  for (int i = 0; i < INPUTS; i++) {
    Input *s = &route->owner->input[i];
    atomic_fetch_add(&s->readers, 1);
    if (atomic_load(&s->active)) {
      BhRateKernel *k = route->kernel[i];
      uint32_t frames = (uint32_t)ceil((k->taps - k->centre) / k->ratio);
      if (frames > maximum)
        maximum = frames;
    }
    atomic_fetch_sub(&s->readers, 1);
  }
  return maximum;
}
static unsigned bits(float f) {
  unsigned u;
  memcpy(&u, &f, 4);
  return u;
}
static float number(unsigned u) {
  float f;
  memcpy(&f, &u, 4);
  return f;
}
API void bh_mix_master(Mixer *m, float gain) {
  if (m && isfinite(gain))
    atomic_store(&m->master, bits(gain));
}
API float bh_mix_master_value(Mixer *m) { return m ? number(atomic_load(&m->master)) : 0; }
/* period=0 preserves the media controller. A nonzero period enables the smooth
 * integral controller for independent capture clocks. Configure off render. */
API int bh_mix_clock_config(Mixer *m, float period_seconds, float maximum_ppm) {
  if (!m || !isfinite(period_seconds) || !isfinite(maximum_ppm) || period_seconds < 0 ||
      (period_seconds > 0 && (period_seconds < .25f || period_seconds > 10)) || maximum_ppm <= 0 ||
      maximum_ppm > 1000)
    return -1;
  atomic_store(&m->clock_period, bits(period_seconds));
  atomic_store(&m->clock_limit, bits(maximum_ppm / 1000000));
  return 0;
}
API Mixer *bh_mix_create(void) {
  Mixer *m = calloc(1, sizeof(*m));
  if (!m)
    return NULL;
  InitializeCriticalSection(&m->lifecycle);
  atomic_init(&m->underruns, 0);
  atomic_init(&m->master, 0x3f800000u);
  atomic_init(&m->call, -1);
  atomic_init(&m->clock_period, bits(0));
  atomic_init(&m->clock_limit, bits(.0005f));
  atomic_init(&m->enhanced, 0);
  atomic_init(&m->native_formats, 0);
  atomic_init(&m->references, 1);
  atomic_init(&m->closing, 0);
  atomic_init(&m->limited, 0);
  bhq_reset_envelope(&m->quality);
  QueryPerformanceFrequency(&m->qpc_frequency);
  const double pi = 3.14159265358979323846;
  for (int p = 0; p <= PHASES; p++) {
    double sum = 0;
    for (int t = 0; t < TAPS; t++) {
      double x = t - 31 - (double)p / PHASES;
      double win = fabs(x) >= 32
                       ? 0
                       : .35875 + .48829 * cos(pi * x / 32) + .14128 * cos(2 * pi * x / 32) +
                             .01168 * cos(3 * pi * x / 32);
      double value = fabs(x) < 1e-12 ? 1 : sin(pi * x) / (pi * x);
      m->sinc[p][t] = (float)(value * win);
      sum += value * win;
    }
    for (int t = 0; t < TAPS; t++)
      m->sinc[p][t] /= (float)sum;
  }
  for (int i = 0; i < INPUTS; i++) {
    Input *s = &m->input[i];
    InitializeCriticalSection(&s->producer);
    atomic_init(&s->read, 0);
    atomic_init(&s->write, 0);
    atomic_init(&s->trim, 0);
    atomic_init(&s->capture_zero_end, 0);
    atomic_init(&s->dropped, 0);
    atomic_init(&s->underruns, 0);
    atomic_init(&s->prefill, 0);
    atomic_init(&s->active, 0);
    atomic_init(&s->readers, 0);
    atomic_init(&s->gain, 0x3f800000u);
    atomic_init(&s->enabled, 1);
    atomic_init(&s->connected, 1);
    atomic_init(&s->epoch, 0);
    atomic_init(&s->drift_view, 1000);
    atomic_init(&s->source_rate, 48000);
    atomic_init(&s->lifetime_revision, 1);
    atomic_init(&s->history_need, 32);
    s->capacity = CAPACITY;
    atomic_init(&s->continuity_mode, 0);
    atomic_init(&s->continuity_min, 0);
    atomic_init(&s->continuity_max, 0);
    atomic_init(&s->target_view, 0);
    atomic_init(&s->jitter_view, 0);
    atomic_init(&s->interval_view, 0);
    atomic_init(&s->gap_owner, BHT_GENERIC);
    atomic_init(&s->consumer_ready, 0);
    atomic_init(&s->consumer_epoch, 0);
    atomic_init(&s->control_generation, 0);
    atomic_init(&s->consumer_generation, 0);
    atomic_init(&s->consumer_publication, 0);
    atomic_init(&s->consumer_support, 0);
    atomic_init(&s->expired, 0);
    atomic_init(&s->presentation, 0);
    atomic_init(&s->deadline_searches, 0);
    atomic_init(&s->recovery_discarded, 0);
    atomic_init(&s->invalid_samples, 0);
    atomic_init(&s->concealed, 0);
    atomic_init(&s->concealed_silence, 0);
    atomic_init(&s->merged, 0);
    atomic_init(&s->rebuffers, 0);
    atomic_init(&s->expanded, 0);
    atomic_init(&s->accelerated, 0);
    atomic_init(&s->fence_reanchors, 0);
    atomic_init(&s->deadline_due, 0);
    atomic_init(&s->deadline_fenced, 0);
    atomic_init(&s->deadline_reserved, 0);
    atomic_init(&s->repair_boundaries,0);atomic_init(&s->repair_windows,0);atomic_init(&s->repair_frames,0);
    atomic_init(&s->repair_highwater,0);
    s->last_fence = UINT64_MAX;
    bhc_reset(&s->continuity);
    s->pcm = calloc(CAPACITY * 2, sizeof(float));
    s->fence = calloc(CAPACITY, 1);
    if (!s->pcm || !s->fence) {
      for (int j = 0; j <= i; j++) {
        free(m->input[j].pcm);
        free(m->input[j].fence);
        DeleteCriticalSection(&m->input[j].producer);
      }
      DeleteCriticalSection(&m->lifecycle);
      free(m);
      return NULL;
    }
  }
  m->default_route = route_create(m, 48000, 1);
  if (!m->default_route) {
    for (int i = 0; i < INPUTS; i++) {
      free(m->input[i].pcm);
      free(m->input[i].fence);
      DeleteCriticalSection(&m->input[i].producer);
    }
    DeleteCriticalSection(&m->lifecycle);
    free(m);
    return NULL;
  }
  return m;
}
/* Final storage release follows all endpoint route leases. */
static void release_mixer(Mixer *m) {
  if (atomic_fetch_sub_explicit(&m->references, 1, memory_order_acq_rel) != 1)
    return;
  while (m->routes)
    bh_mix_route_free(m->routes);
  for (int i = 0; i < INPUTS; i++) {
    free(m->input[i].pcm);
    free(m->input[i].fence);
    DeleteCriticalSection(&m->input[i].producer);
  }
  DeleteCriticalSection(&m->lifecycle);
  free(m);
}
API void bh_mix_free(Mixer *m) {
  if (m && !atomic_exchange_explicit(&m->closing, 1, memory_order_acq_rel))
    release_mixer(m);
}
#include "audio_format_plan.inc"
static int add_source(Mixer *m, uint32_t target, uint32_t maximum) {
  if (!m || !maximum || maximum > CAPACITY - TAPS || target > maximum)
    return -1;
  EnterCriticalSection(&m->lifecycle);
  int index=-1;
  if(!atomic_load(&m->closing))
    for(int i=0;i<INPUTS;++i)
      if(!atomic_load(&m->input[i].active) && !m->input[i].reserved) {
        index=i;m->input[i].reserved=1;
        atomic_fetch_add(&m->input[i].lifetime_revision,1);break;
      }
  LeaveCriticalSection(&m->lifecycle);
  if(index<0) return -1;
  if(bh_mix_format(m,index,48000)<0) {
    EnterCriticalSection(&m->lifecycle);m->input[index].reserved=0;
    LeaveCriticalSection(&m->lifecycle);return -1;
  }
  EnterCriticalSection(&m->lifecycle);
  Input *s=&m->input[index];
  EnterCriticalSection(&s->producer);
  if(atomic_load(&m->closing)) {
    s->reserved=0;LeaveCriticalSection(&s->producer);
    LeaveCriticalSection(&m->lifecycle);return -1;
  }
  atomic_store(&s->read, 0);
  atomic_store(&s->write, 0);
  atomic_store(&s->trim, 0);
  atomic_store(&s->capture_zero_end, 0);
  atomic_store(&s->dropped, 0);
  atomic_store(&s->underruns, 0);
  atomic_store(&s->prefill, 0);
  atomic_store(&s->gain, 0x3f800000u);
  atomic_store(&s->enabled, 1);
  atomic_store(&s->connected, 1);
  atomic_store(&s->epoch, 0);
  atomic_store(&s->drift_view, 1000);
  s->target = target;
  s->maximum = maximum;
  s->base_target = target;
  s->base_maximum = maximum;
  s->base_min = s->base_max = 0;
  atomic_store(&s->continuity_min, 0);
  atomic_store(&s->continuity_max, 0);
  s->seen_epoch = s->history_count = 0;
  s->cursor = s->available = s->rendered = 0;
  s->presentation_fraction = 0;
  s->concealed_total = s->silent_total = s->merged_total = 0;
  s->render_rate = 0;
  s->gate = 1;
  s->buffering = 1;
  s->recover_late = 0;
  s->phase = s->drift = 0;
  bht_clock_reset(&s->clock, target);
  memset(&s->arrival, 0, sizeof(s->arrival));
  reset_cadence(s);
  s->deadline_debt = 0;
  atomic_store(&s->gap_owner, BHT_GENERIC);
  atomic_store(&s->consumer_ready, 0);
  atomic_store(&s->consumer_epoch, 0);
  atomic_store(&s->control_generation, 0);
  atomic_store(&s->consumer_generation, 0);
  atomic_store(&s->consumer_publication, 0);
  atomic_store(&s->consumer_support, 0);
  atomic_store(&s->expired, 0);
  atomic_store(&s->presentation, 0);
  atomic_store(&s->deadline_searches, 0);
  atomic_store(&s->recovery_discarded, 0);
  atomic_store(&s->invalid_samples, 0);
  atomic_store(&s->continuity_mode, 0);
  atomic_store(&s->target_view, target);
  atomic_store(&s->jitter_view, 0);
  atomic_store(&s->concealed, 0);
  atomic_store(&s->concealed_silence, 0);
  atomic_store(&s->merged, 0);
  atomic_store(&s->rebuffers, 0);
  atomic_store(&s->expanded, 0);
  atomic_store(&s->accelerated, 0);
  atomic_store(&s->fence_reanchors, 0);
  atomic_store(&s->deadline_due, 0);
  atomic_store(&s->deadline_fenced, 0);
  atomic_store(&s->deadline_reserved, 0);
  atomic_store(&s->repair_boundaries,0);atomic_store(&s->repair_windows,0);atomic_store(&s->repair_frames,0);
  s->last_fence = UINT64_MAX;
  s->repair_checked=0;s->repair_remaining=s->repair_total=s->repair_waiting=0;
  atomic_store(&s->repair_highwater,0);
  s->last_arrival = 0;
  s->previous_frames = s->adaptive_target = s->adaptive_decay = 0;
  s->capture_blocked = 0;
  s->starve_frames = s->deficit_frames = 0;
  s->jitter_peak = 0;
  bhc_reset(&s->continuity);
  memset(&s->quality, 0, sizeof(s->quality));
  s->slot_id = atomic_fetch_add(&s->lifetime_revision,1) + 1;
  s->reserved=0;
  atomic_store(&s->active, 1);
  LeaveCriticalSection(&s->producer);
  LeaveCriticalSection(&m->lifecycle);
  return index;
}
API int bh_mix_add(Mixer *m,uint32_t target,uint32_t maximum) {
  if(!m) return -1;
  atomic_fetch_add(&m->references,1);
  int index=add_source(m,target,maximum);
  release_mixer(m);
  return index;
}
API void bh_mix_remove(Mixer *m, int index) {
  if (!m || index < 0 || index >= INPUTS)
    return;
  EnterCriticalSection(&m->lifecycle);
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  atomic_store(&s->active, 0);
  atomic_fetch_add(&s->lifetime_revision,1);
  /* Only control waits; already acquired callbacks complete normally. */
  while (atomic_load(&s->readers))
    Sleep(0);
  int expected = index;
  atomic_compare_exchange_strong(&m->call, &expected, -1);
  LeaveCriticalSection(&s->producer);
  LeaveCriticalSection(&m->lifecycle);
}
static void retire_pcm(Input *s) {
  atomic_store(&s->trim, atomic_load(&s->write));
  s->last_arrival = 0;
  s->previous_frames = 0;
  s->jitter_peak = 0;
  memset(&s->arrival, 0, sizeof(s->arrival));
  reset_cadence(s);
  atomic_store(&s->jitter_view, 0);
  atomic_fetch_add(&s->epoch, 1);
  atomic_store(&s->consumer_ready, 0);
}
API void bh_mix_clear(Mixer *m, int index) {
  if (!m || index < 0 || index >= INPUTS)
    return;
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  retire_pcm(s);
  atomic_fetch_add(&s->lifetime_revision,1);
  LeaveCriticalSection(&s->producer);
}
/* A privacy boundary retires audio, not the device or a staged format swap.
 * Subsequent writes preserve clock progress with zeros at the original rate. */
void bh_mix_capture_block(Mixer *m, int index, int blocked) {
  if (!m || index < 0 || index >= INPUTS) return;
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  if (blocked && !s->capture_blocked) retire_pcm(s);
  if (!blocked && s->capture_blocked)
    atomic_store(&s->capture_zero_end, atomic_load(&s->write));
  s->capture_blocked = !!blocked;
  LeaveCriticalSection(&s->producer);
}
API void bh_mix_gain(Mixer *m, int index, float gain) {
  if (m && index >= 0 && index < INPUTS && isfinite(gain))
    atomic_store(&m->input[index].gain, bits(gain));
}
API void bh_mix_gate(Mixer *m, int index, int enabled) {
  if (m && index >= 0 && index < INPUTS) {
    if (atomic_exchange(&m->input[index].enabled, !!enabled) != (unsigned)!!enabled)
      atomic_fetch_add(&m->input[index].control_generation, 1);
    if (!enabled) atomic_store(&m->input[index].consumer_ready, 0);
  }
}
/* Transport lifetime is independent of UI/continuity gates. A late decoder
 * commit cannot reopen a physically retired connection. Lock-free on USB. */
API void bh_mix_connected(Mixer *m,int index,int connected) {
  if(m && index>=0 && index<INPUTS) {
    if (atomic_exchange(&m->input[index].connected,!!connected) != (unsigned)!!connected)
      atomic_fetch_add(&m->input[index].control_generation,1);
    if (!connected) atomic_store(&m->input[index].consumer_ready,0);
  }
}
API void bh_mix_call(Mixer *m, int index) {
  if (m)
    atomic_store(&m->call, index);
}
static void write_timed(Mixer *m, int index, const float *pcm, uint32_t frames, uint64_t arrival,
                        int mono, const uint8_t *fence) {
  if (!m || !pcm || index < 0 || index >= INPUTS || !frames)
    return;
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  if (!atomic_load(&s->active)) {
    LeaveCriticalSection(&s->producer);
    return;
  }
  if (frames > s->maximum) {
    atomic_fetch_add(&s->dropped, bht_duration(frames - s->maximum, atomic_load(&s->source_rate)));
    pcm += (frames - s->maximum) * (mono ? 1 : 2);
    if (fence) fence += frames - s->maximum;
    frames = s->maximum;
  }
  if (atomic_load(&s->continuity_mode) && atomic_load(&s->gap_owner) == BHT_GENERIC) {
    LARGE_INTEGER now;
    if (arrival)
      now.QuadPart = (LONGLONG)arrival;
    else
      QueryPerformanceCounter(&now);
    if (s->last_arrival) {
      double elapsed =
          (double)((uint64_t)now.QuadPart - s->last_arrival) / m->qpc_frequency.QuadPart;
      double late = elapsed * atomic_load(&s->source_rate) - s->previous_frames;
      if (late < 0)
        late = 0;
      if (late > atomic_load(&s->source_rate) / 10.)
        late = atomic_load(&s->source_rate) / 10.;
      s->jitter_peak = fmax(late, s->jitter_peak * exp(-elapsed / 5));
      atomic_store(&s->jitter_view, (unsigned)s->jitter_peak);
    }
    s->last_arrival = (uint64_t)now.QuadPart;
    s->previous_frames = frames;
  }
  uint64_t w = atomic_load_explicit(&s->write, memory_order_relaxed),
           r = atomic_load_explicit(&s->read, memory_order_acquire);
  if (w - r + frames > s->capacity) {
    /* Never overwrite a sample a callback may currently be reading. */
    atomic_fetch_add(&s->dropped, bht_duration(frames, atomic_load(&s->source_rate)));
    atomic_store(&s->trim, w);
    LeaveCriticalSection(&s->producer);
    return;
  }
  uint32_t at = (uint32_t)(w % s->capacity);
  uint32_t first = frames < s->capacity-at ? frames : s->capacity-at;
  if (fence) {
    memcpy(s->fence+at, fence, first);
    memcpy(s->fence, fence+first, frames-first);
    /* Producer work, never callback work. Publish this hint before the PCM
     * release below; a consumer limits it to its acquired write snapshot. */
    for(uint32_t end=frames;end;--end) if(fence[end-1]&BH_PCM_BOUNDARY_REPAIR) {
      atomic_store_explicit(&s->repair_highwater,w+end,memory_order_relaxed);
      break;
    }
  } else {
    memset(s->fence+at, 0, first);
    memset(s->fence, 0, frames-first);
  }
  unsigned owner = atomic_load(&s->gap_owner);
  if (owner == BHT_CAPTURE || owner == BHT_VOICE)
    observe_pcm_unit(s, frames, 1);
  uint64_t invalid = 0;
  for (uint32_t i = 0; i < frames; i++) {
    uint32_t frame = (at + i) % s->capacity;
    for (int ch = 0; ch < 2; ch++) {
      float value = s->capture_blocked ? 0.0f : pcm[mono ? i : i * 2 + ch];
      /* More than 24 dB above normalized full scale is outside the supported
       * input domain, not normal 0–200% gain. Reject it before it can drive
       * the shared limiter or poison an interpolation/filter history. */
      if (!isfinite(value) || fabsf(value) > 16) {
        value = 0;
        invalid++;
      }
      s->pcm[frame * 2 + ch] = value;
    }
  }
  atomic_fetch_add(&s->invalid_samples, invalid);
  /* Logical retirement is not physical ring ownership. Old callbacks may
   * still read retired slots, so capacity above uses actual read. Maximum
   * inventory uses max(read,trim), and a new write never moves trim backwards
   * across an explicit clear/source epoch. Producers share this lock. */
  uint64_t trim=atomic_load_explicit(&s->trim,memory_order_acquire);
  uint64_t effective=r>trim?r:trim;
  if (w-effective+frames>s->maximum) {
    uint64_t next=w+frames-s->maximum;
    if (next>trim) atomic_store_explicit(&s->trim,next,memory_order_release);
  }
  atomic_store_explicit(&s->write, w + frames, memory_order_release);
  LeaveCriticalSection(&s->producer);
}
API void bh_mix_write(Mixer *m, int index, const float *pcm, uint32_t frames) {
  write_timed(m, index, pcm, frames, 0, 0, NULL);
}
API void bh_mix_write_fenced(Mixer *m, int index, const float *pcm,
                             const uint8_t *fence, uint32_t frames) {
  write_timed(m, index, pcm, frames, 0, 0, fence);
}
/* Offline virtual-clock harness. Production writes always use the real QPC. */
API void bh_mix_test_write_at(Mixer *m, int index, const float *pcm, uint32_t frames,
                              uint64_t arrival) {
  write_timed(m, index, pcm, frames, arrival, 0, NULL);
}
API void bh_mix_write_s16_mono(Mixer *m, int index, const int16_t *pcm, uint32_t frames) {
  if (!m || !pcm || frames > CAPACITY)
    return;
  /* Called on the voice worker. Native stack chunks avoid Python arrays. */
  float stereo[480 * 2];
  while (frames) {
    uint32_t take = frames < 480 ? frames : 480;
    for (uint32_t i = 0; i < take; i++)
      stereo[i * 2] = stereo[i * 2 + 1] = pcm[i] / 32768.0f;
    bh_mix_write(m, index, stereo, take);
    pcm += take;
    frames -= take;
  }
}
API void bh_mix_write_f32_mono(Mixer *m, int index, const float *pcm, uint32_t frames) {
  write_timed(m, index, pcm, frames, 0, 1, NULL);
}
API void bh_mix_write_f32_mono_fenced(Mixer *m, int index, const float *pcm,
                                      const uint8_t *fence, uint32_t frames) {
  write_timed(m, index, pcm, frames, 0, 1, fence);
}
API int bh_mix_timeline(Mixer *m, int index, int owner) {
  if (!m || index < 0 || index >= INPUTS || owner < BHT_GENERIC || owner > BHT_CAPTURE)
    return -1;
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  if (atomic_exchange(&s->gap_owner, (unsigned)owner) != (unsigned)owner)
    reset_cadence(s);
  LeaveCriticalSection(&s->producer);
  return 0;
}
/* Control-only budget update, while the stream consumer is stopped. Keep
 * samples/format/history; LE capture and classic voice restore their own budget. */
API int bh_mix_budget(Mixer *m, int index, uint32_t canonical) {
  if (!m || index < 0 || index >= INPUTS) return -1;
  EnterCriticalSection(&m->lifecycle);
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  uint32_t target = (uint32_t)bht_scale(canonical, BHT_RATE, atomic_load(&s->source_rate));
  int valid = canonical <= s->base_maximum;
  if (valid) {
    int active = atomic_exchange(&s->active, 0);
    while (atomic_load(&s->readers)) Sleep(0);
    s->base_target = canonical;
    s->target = s->adaptive_target = target;
    atomic_store(&s->target_view, target);
    atomic_store(&s->active, active);
  }
  LeaveCriticalSection(&s->producer);
  LeaveCriticalSection(&m->lifecycle);
  return valid ? 0 : -1;
}
API void bh_mix_observe(Mixer *m, int index, uint64_t position, uint64_t arrival) {
  if (!m || index < 0 || index >= INPUTS)
    return;
  Input *s = &m->input[index];
  EnterCriticalSection(&s->producer);
  if (atomic_load(&s->gap_owner) == BHT_CAPTURE) {
    if (s->arrival.valid && arrival > s->arrival.arrival && position > s->arrival.position &&
        position - s->arrival.position <= BHT_RATE / 10)
      observe_pcm_unit(s, bht_scale(position - s->arrival.position, BHT_RATE,
                                   atomic_load(&s->source_rate)), 0);
  } else
    reset_cadence(s);
  double jitter = bht_arrival(&s->arrival, position, arrival, m->qpc_frequency.QuadPart);
  atomic_store_explicit(&s->jitter_view,
                        (unsigned)(jitter * atomic_load(&s->source_rate) / BHT_RATE),
                        memory_order_release);
  LeaveCriticalSection(&s->producer);
}
API void bh_mix_observe_confident(Mixer *m, int index, uint64_t position,
                                 uint64_t arrival, uint32_t uncertain) {
  if (!m || index<0 || index>=INPUTS) return;
  Input *s=&m->input[index];
  EnterCriticalSection(&s->producer);
  if (atomic_load(&s->gap_owner) == BHT_MEDIA) {
    bht_cadence(&s->cadence, &s->arrival, position, arrival,
                m->qpc_frequency.QuadPart, uncertain);
    atomic_store_explicit(&s->interval_view,
        (s->cadence.stable || s->cadence.render_grace)
            ? (unsigned)bht_scale(s->cadence.unit, BHT_RATE, atomic_load(&s->source_rate)) : 0,
        memory_order_release);
  }
  double jitter=bht_arrival_confident(&s->arrival,position,arrival,
                                     m->qpc_frequency.QuadPart,uncertain);
  atomic_store_explicit(&s->jitter_view,
      (unsigned)(jitter*atomic_load(&s->source_rate)/BHT_RATE),memory_order_release);
  LeaveCriticalSection(&s->producer);
}
/* Worker-only conservative snapshot. Actual ring room and original receipt
 * age bound synthetic audio; this is not a reservation or a debt credit. */
API void bh_mix_gap_budget(Mixer *m, int index, uint32_t rate, uint64_t arrival,
                           uint32_t *free_frames, uint32_t *remaining_frames) {
  if (!free_frames || !remaining_frames) return;
  *free_frames=*remaining_frames=0;
  if (!m || index<0 || index>=INPUTS || !rate || !arrival) return;
  Input *s=&m->input[index];
  EnterCriticalSection(&s->producer);
  if (atomic_load(&s->active) && atomic_load(&s->source_rate)==rate) {
    uint64_t w=atomic_load_explicit(&s->write,memory_order_acquire);
    uint64_t r=atomic_load_explicit(&s->read,memory_order_acquire);
    uint64_t trim=atomic_load_explicit(&s->trim,memory_order_acquire);
    if (trim>r) r=trim;
    uint64_t queued=w>r?w-r:0;
    *free_frames=queued<s->maximum?s->maximum-(uint32_t)queued:0;
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    uint64_t elapsed=(uint64_t)now.QuadPart>arrival?(uint64_t)now.QuadPart-arrival:0;
    uint64_t bound=(uint64_t)s->maximum*m->qpc_frequency.QuadPart/rate;
    if (elapsed<bound) {
      uint64_t used=elapsed*rate/m->qpc_frequency.QuadPart;
      *remaining_frames=used<s->maximum?s->maximum-(uint32_t)used:0;
      uint64_t horizon=queued+rate/50u;
      /* The decoder reserves the entire incoming real unit BEFORE allocating
       * even one gap. A fixed 20 ms horizon can starve a 21+ ms unit forever
       * once the queue shrinks. Allow at most one extra regular interval at
       * a plausible two-unit receipt, never for a late worker or a burst.
       * Free space and age remain independent hard limits. A missing sequence
       * or damaged unit must still be confirmed by the codec. */
      if (s->cadence.stable && arrival > s->arrival.arrival) {
        double units = (double)(arrival-s->arrival.arrival)*BHT_RATE /
                       ((double)m->qpc_frequency.QuadPart*s->cadence.unit);
        uint64_t unit = ((uint64_t)(s->cadence.unit+1)*rate+BHT_RATE-1)/BHT_RATE;
        if (units >= 1.25 && units <= 2.75 && used < unit && horizon < 2*unit)
          horizon = 2*unit;
      }
      if (*remaining_frames>horizon) *remaining_frames=(uint32_t)horizon;
    }
  }
  LeaveCriticalSection(&s->producer);
}
static float sample(Input *s, int offset, int channel) {
  if (offset < 0) {
    if (!s->history_count)
      offset = 0;
    else {
      if (offset < -(int)s->history_count)
        offset = -(int)s->history_count;
      return s->history[((int)s->history_count + offset) * 2 + channel];
    }
  }
  if ((uint64_t)offset >= s->available)
    offset = (int)s->available - 1;
  return s->pcm[((s->cursor + (uint32_t)offset) % s->capacity) * 2 + channel];
}
static float interpolate(Mixer *m, Input *s, int offset, int channel, float fraction) {
  float phase = fraction * PHASES;
  int index = (int)phase;
  float blend = phase - index, value = 0;
  if (index >= PHASES)
    return sample(s, offset + 1, channel);
  for (int t = 0; t < TAPS; t++)
    value += sample(s, offset + t - 31, channel) *
             (m->sinc[index][t] + blend * (m->sinc[index + 1][t] - m->sinc[index][t]));
  return value;
}
static void prepare_boundary(Mixer *m, Input *s, const BhRateKernel *kernel) {
  uint32_t left = kernel->centre;
  for (uint32_t j = 0; j < left; j++)
    for (int ch = 0; ch < 2; ch++)
      m->boundary[j * 2 + ch] = sample(s, (int)j - (int)left, ch);
  uint32_t count = s->available < kernel->taps ? (uint32_t)s->available : kernel->taps;
  uint32_t at = (uint32_t)(s->cursor % s->capacity);
  uint32_t first = count < s->capacity - at ? count : s->capacity - at;
  memcpy(m->boundary + left * 2, s->pcm + at * 2, first * 2 * sizeof(float));
  memcpy(m->boundary + (left + first) * 2, s->pcm, (count - first) * 2 * sizeof(float));
  s->boundary = m->boundary;
}
static void interpolate_stereo(const BhRateKernel *k, Input *s, int offset, double fraction,
                               float out[2]) {
  double phase = fraction * BHR_PHASES;
  uint32_t index = (uint32_t)phase;
  if (index >= BHR_PHASES)
    index = BHR_PHASES - 1;
  double x = phase - index, x2 = x * x, x3 = x2 * x;
  double h00 = 2 * x3 - 3 * x2 + 1, h10 = x3 - 2 * x2 + x;
  double h01 = -2 * x3 + 3 * x2, h11 = x3 - x2;
  const double *a = k->coefficient + (size_t)index * k->taps * 2;
  const double *b = a + k->taps * 2;
  __m128d sum = _mm_setzero_pd();
  int start = offset - (int)k->centre;
  /* The usual path reads contiguous stereo frames and computes each filter
   * coefficient once for both channels. Edges use private native history. */
  uint32_t at = (uint32_t)((s->cursor + (uint32_t)(start < 0 ? 0 : start)) % s->capacity);
  int contiguous =
      start >= 0 && (uint64_t)start + k->taps <= s->available && at + k->taps <= s->capacity;
  const float *window = contiguous ? s->pcm + at * 2 : NULL;
  if (start < 0 && s->boundary) {
    window = s->boundary + offset * 2;
    contiguous = 1;
  }
  if (contiguous) {
    __m128d left = _mm_setzero_pd(), right = _mm_setzero_pd();
    __m128d w00 = _mm_set1_pd(h00), w10 = _mm_set1_pd(h10);
    __m128d w01 = _mm_set1_pd(h01), w11 = _mm_set1_pd(h11);
    for (uint32_t t = 0; t < k->taps; t += 2) {
      __m128d c = _mm_add_pd(_mm_add_pd(_mm_mul_pd(w00, _mm_loadu_pd(a + t)),
                                        _mm_mul_pd(w10, _mm_loadu_pd(a + k->taps + t))),
                             _mm_add_pd(_mm_mul_pd(w01, _mm_loadu_pd(b + t)),
                                        _mm_mul_pd(w11, _mm_loadu_pd(b + k->taps + t))));
      __m128 pcm = _mm_loadu_ps(window + t * 2);
      __m128d l = _mm_cvtps_pd(_mm_shuffle_ps(pcm, pcm, _MM_SHUFFLE(2, 0, 2, 0)));
      __m128d r = _mm_cvtps_pd(_mm_shuffle_ps(pcm, pcm, _MM_SHUFFLE(3, 1, 3, 1)));
      left = _mm_add_pd(left, _mm_mul_pd(c, l));
      right = _mm_add_pd(right, _mm_mul_pd(c, r));
    }
    double l[2], r[2];
    _mm_storeu_pd(l, left);
    _mm_storeu_pd(r, right);
    out[0] = (float)(l[0] + l[1]);
    out[1] = (float)(r[0] + r[1]);
    return;
  }
  for (uint32_t t = 0; t < k->taps; t++) {
    double c = h00 * a[t] + h10 * a[k->taps + t] + h01 * b[t] + h11 * b[k->taps + t];
    __m128d pcm = _mm_set_pd(sample(s, start + (int)t, 1), sample(s, start + (int)t, 0));
    sum = _mm_add_pd(sum, _mm_mul_pd(pcm, _mm_set1_pd(c)));
  }
  _mm_storel_pi((__m64 *)out, _mm_cvtpd_ps(sum));
}
static void save_history(Input *s, uint32_t consumed) {
  uint32_t limit = atomic_load(&s->history_need);
  uint32_t keep = consumed < limit ? consumed : limit,
           old = s->history_count < limit - keep ? s->history_count : limit - keep;
  if (old)
    memmove(s->history, s->history + (s->history_count - old) * 2, old * 2 * sizeof(float));
  for (uint32_t j = 0; j < keep; j++)
    for (int ch = 0; ch < 2; ch++)
      s->history[(old + j) * 2 + ch] = sample(s, (int)(consumed - keep + j), ch);
  s->history_count = old + keep;
}
/* Adapted from PipeWire spa/plugins/bluez5/rate-control.h, MIT.
 * Copyright (c) 2022 Pauli Virtanen. Original revision/source/license retained
 * in vendor/pipewire-rate-control. The low-pass average plus accumulated rate
 * term matches clocks without the permanent queue displacement of pure P.
 * Units are frames; duration and period use the same 48kHz clock. */
static double clock_update(Input *s, double duration, double target, double period, double limit) {
  double ratio =
      bht_clock_update(&s->clock, (double)s->available - s->phase, duration, target, period, limit);
  s->drift = ratio - 1;
  return ratio;
}
/* If input resumed in a burst, trim only excess placeholders that were
 * explicitly written as zeros. Never discard a single fresh capture frame. */
static void retire_capture_padding(Input *s, uint32_t target) {
  uint64_t end = atomic_load_explicit(&s->capture_zero_end, memory_order_acquire);
  if (end <= s->cursor || s->available <= target) return;
  uint64_t extra = s->available - target;
  /* The control target is the mean before each read, not the high water
   * immediately after a capture callback. Retiring to that mean at unmute
   * steals half a delivery from the following trough. Preserve the normal
   * burst envelope. This applies only to queued mute padding, never to
   * steady playback, the clock setpoint or the negotiated LE budget. */
  if (atomic_load_explicit(&s->gap_owner, memory_order_relaxed) == BHT_CAPTURE) {
    uint32_t unit = atomic_load_explicit(&s->interval_view, memory_order_acquire);
    uint32_t half = (unit + 1) / 2;
    if (extra <= half) return;
    extra -= half;
  }
  if (extra > end - s->cursor) extra = end - s->cursor;
  s->cursor += extra;
  s->available -= extra;
}
static int render_legacy(Mixer *m, float *output, uint32_t count, float master) {
  if (!m || !output || count > CAPACITY || !isfinite(master))
    return -1;
  memset(output, 0, count * 2 * sizeof(float));
  int call = atomic_load(&m->call);
  double clock_period = number(atomic_load(&m->clock_period)),
         clock_limit = number(atomic_load(&m->clock_limit));
  for (int i = 0; i < INPUTS; i++) {
    Input *s = &m->input[i];
    atomic_fetch_add(&s->readers, 1);
    if (!atomic_load(&s->active)) {
      atomic_fetch_sub(&s->readers, 1);
      continue;
    }
    uint64_t w = atomic_load_explicit(&s->write, memory_order_acquire),
             trim = atomic_load_explicit(&s->trim, memory_order_acquire);
    if (trim > w)
      trim = w;
    unsigned epoch = atomic_load_explicit(&s->epoch, memory_order_acquire);
    unsigned control_generation = atomic_load(&s->control_generation);
    if (trim > s->cursor || epoch != s->seen_epoch) {
      if (trim > s->cursor) {
        if (epoch == s->seen_epoch)
          atomic_fetch_add(&s->dropped, bht_duration(trim - s->cursor, atomic_load(&s->source_rate)));
        s->cursor = trim;
      }
      s->history_count = 0;
      s->phase = s->drift = 0;
      s->buffering = 1;
      s->seen_epoch = epoch;
      s->repair_checked=s->cursor;s->repair_remaining=s->repair_total=s->repair_waiting=0;
    }
    s->available = w - s->cursor;
    /* Observe the queue at the centre of this render quantum. Comparing a
     * pre-render queue directly with the requested buffer otherwise costs
     * half a callback of safety margin, especially for 20ms HFP + jitter.
     * Legacy media keeps its original queue semantics and controller. */
    int smooth_clock = s->target && (clock_period > 0 || call == i);
    uint32_t clock_target = s->target;
    if (smooth_clock) {
      uint64_t centred = (uint64_t)s->target + count / 2;
      clock_target = (uint32_t)(centred > s->maximum ? s->maximum : centred);
    }
    retire_capture_padding(s, clock_target);
    if (s->buffering && s->available < clock_target) {
      atomic_fetch_add(&s->prefill, count);
      consumer_publish(s, epoch, control_generation, 0, 0);
      atomic_fetch_sub(&s->readers, 1);
      continue;
    }
    if (s->buffering) {
      bht_clock_reset(&s->clock, clock_target);
      s->drift = 0;
    }
    s->buffering = 0;
    float gain = number(atomic_load(&s->gain)) * ((call >= 0 && call != i) ? .15f : 1);
    float target = (atomic_load(&s->enabled) && atomic_load(&s->connected)) ? 1 : 0;
    double ratio = 1;
    if (smooth_clock) {
      ratio = clock_update(s, count, clock_target, (clock_period > 0 ? clock_period : 3) * 48000,
                           clock_period > 0 ? clock_limit : .001);
    } else if (s->target && s->rendered > 96000) {
      double wanted = ((double)s->available - s->target) / 48000 * .02;
      if (wanted > .0005)
        wanted = .0005;
      if (wanted < -.0005)
        wanted = -.0005;
      s->drift += .005 * (wanted - s->drift);
      ratio += s->drift;
    }
    uint32_t produced = 0;
    double position = s->phase;
    uint64_t repair_limit=atomic_load_explicit(&s->repair_highwater,memory_order_relaxed);
    if(repair_limit>w) repair_limit=w;
    int repair_work=s->repair_waiting || repair_limit>s->repair_checked;
    for (; produced < count && (uint64_t)position < s->available; produced++, position += ratio) {
      int offset = (int)position;
      float fraction = (float)(position - offset);
      if(repair_work) repair_boundaries(s,m->default_route,s->cursor+(uint32_t)offset,0);
      if (s->gate < target)
        s->gate = fminf(target, s->gate + 1.0f / 480);
      else if (s->gate > target)
        s->gate = fmaxf(target, s->gate - 1.0f / 480);
      for (int ch = 0; ch < 2; ch++) {
        float value =
            fraction == 0 ? sample(s, offset, ch) : interpolate(m, s, offset, ch, fraction);
        if (isfinite(value))
          output[produced * 2 + ch] += value * gain * s->gate;
      }
    }
    uint32_t consumed = (uint32_t)position;
    if (consumed > s->available)
      consumed = (uint32_t)s->available;
    if(repair_work) repair_released(s,s->cursor+consumed);
    else if(s->repair_checked<s->cursor+consumed) s->repair_checked=s->cursor+consumed;
    save_history(s, consumed);
    s->cursor += consumed;
    s->available -= consumed;
    s->phase = s->available ? position - consumed : 0;
    s->rendered += produced;
    if (produced < count) {
      s->buffering = 1;
      atomic_fetch_add(&m->underruns, 1);
      atomic_fetch_add(&s->underruns, 1);
    }
    double ppm = s->drift * 1000000;
    if (ppm < -1000)
      ppm = -1000;
    if (ppm > 1000)
      ppm = 1000;
    atomic_store(&s->drift_view, (unsigned)llround(ppm + 1000));
    consumer_publish(s, epoch, control_generation, 0,
                     !s->buffering && consumed != 0 &&
                     atomic_load(&s->enabled) && atomic_load(&s->connected));
    atomic_fetch_sub(&s->readers, 1);
  }
  float peak = 0;
  for (uint32_t j = 0; j < count * 2; j++) {
    output[j] *= master;
    float value = fabsf(output[j]);
    if (value > peak)
      peak = value;
  }
  if (peak > .98f) {
    float scale = .98f / peak;
    for (uint32_t j = 0; j < count * 2; j++)
      output[j] *= scale;
  }
  return 1;
}
#include "audio_mix_continuity.inc"
/* Worker-only playout view. Raw FIFO room still owns capacity budgeting;
 * samples held solely as SRC future support cannot postpone a deadline.
 * An overlapping consumer/format/control publication fails closed, without
 * a retry loop, and a new producer write is visible before another render. */
API uint32_t bh_mix_playout_frames(Mixer *m, int index, uint64_t *frames) {
  if (!frames) return 0;
  *frames = 0;
  if (!m || index < 0 || index >= INPUTS) return 0;
  Input *s = &m->input[index];
  unsigned publication = atomic_load_explicit(&s->consumer_publication, memory_order_acquire);
  if (publication & 1u) return 0;
  unsigned epoch = atomic_load(&s->epoch);
  unsigned generation = atomic_load(&s->control_generation);
  if (!atomic_load_explicit(&s->consumer_ready, memory_order_acquire) ||
      atomic_load(&s->consumer_epoch) != epoch ||
      atomic_load(&s->consumer_generation) != generation) return 0;
  uint32_t rate = atomic_load(&s->source_rate);
  uint32_t support = atomic_load(&s->consumer_support);
  uint64_t r = atomic_load_explicit(&s->read, memory_order_acquire);
  uint64_t w = atomic_load_explicit(&s->write, memory_order_acquire);
  uint64_t trim = atomic_load_explicit(&s->trim, memory_order_acquire);
  if (trim > r) r = trim;
  uint64_t queued = w > r ? w - r : 0;
  if (!atomic_load(&s->active) || !atomic_load(&s->enabled) || !atomic_load(&s->connected) ||
      !atomic_load_explicit(&s->consumer_ready, memory_order_acquire) ||
      atomic_load(&s->epoch) != epoch || atomic_load(&s->control_generation) != generation ||
      atomic_load_explicit(&s->consumer_publication, memory_order_acquire) != publication)
    return 0;
  *frames = queued > support ? bht_scale(queued - support, rate, BHT_RATE) : 0;
  return 1;
}
API uint64_t bh_mix_value(Mixer *m, int index, int field) {
  if (!m)
    return 0;
  if (index < 0)
    return field == 0   ? atomic_load(&m->underruns)
           : field == 1 ? (atomic_load(&m->enhanced) ? BHQ_LOOKAHEAD : 0)
           : field == 2 ? atomic_load(&m->limited)
                        : 0;
  if (index >= INPUTS)
    return 0;
  Input *s = &m->input[index];
  uint32_t rate = atomic_load(&s->source_rate);
  if (field == 20)
    return rate;
  if (field == 25) return atomic_load(&s->fence_reanchors);
  if (field == 27) return atomic_load(&s->repair_boundaries);
  if (field == 28) return atomic_load(&s->repair_windows);
  if (field == 29) return atomic_load(&s->repair_frames);
  if (field == 30) return bht_frames(atomic_load(&s->deadline_due));
  if (field == 31) return bht_frames(atomic_load(&s->deadline_fenced));
  if (field == 32) return bht_frames(atomic_load(&s->deadline_reserved));
  if (field == 26) {
    unsigned generation = atomic_load(&s->control_generation);
    return atomic_load_explicit(&s->consumer_ready, memory_order_acquire) &&
           atomic_load(&s->consumer_epoch) == atomic_load(&s->epoch) &&
           atomic_load(&s->consumer_generation) == generation &&
           atomic_load(&s->active) && atomic_load(&s->connected) && atomic_load(&s->enabled) &&
           atomic_load(&s->control_generation) == generation;
  }
  if (field == 0) {
    uint64_t r = atomic_load_explicit(&s->read, memory_order_acquire),
             w = atomic_load_explicit(&s->write, memory_order_acquire),
             trim = atomic_load(&s->trim);
    if (trim > r)
      r = trim;
    return w > r ? bht_scale(w - r, rate, BHT_RATE) : 0;
  }
  if (field == 1)
    return bht_frames(atomic_load(&s->dropped));
  if (field == 3)
    return atomic_load(&s->underruns);
  if (field == 4)
    return atomic_load(&s->prefill);
  if (field == 5)
    return bht_scale(atomic_load(&s->target_view), rate, BHT_RATE);
  if (field == 6)
    return bht_scale(atomic_load(&s->jitter_view), rate, BHT_RATE);
  if (field == 7)
    return atomic_load(&s->concealed);
  if (field == 8)
    return atomic_load(&s->concealed_silence);
  if (field == 9)
    return atomic_load(&s->merged);
  if (field == 10)
    return atomic_load(&s->rebuffers);
  if (field == 11)
    return atomic_load(&s->expanded);
  if (field == 12)
    return atomic_load(&s->accelerated);
  if (field == 13)
    return bht_frames(atomic_load(&s->expired));
  if (field == 14)
    return atomic_load(&s->gap_owner);
  if (field == 15)
    return bht_scale(atomic_load(&s->write), rate, BHT_RATE);
  if (field == 16)
    return atomic_load(&s->presentation);
  if (field == 17)
    return atomic_load(&s->deadline_searches);
  if (field == 18)
    return bht_frames(atomic_load(&s->recovery_discarded));
  if (field == 19)
    return atomic_load(&s->invalid_samples);
  return atomic_load(&s->drift_view);
}
