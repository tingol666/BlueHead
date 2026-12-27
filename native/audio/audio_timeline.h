/* Common software audio clock and presentation contract. Apache-2.0.
 * Rate controller adapted from PipeWire rate-control.h, MIT, Copyright (c)
 * 2022 Pauli Virtanen. Pinned source/license: vendor/pipewire-rate-control.
 * Positions are 64-bit frames on the canonical 48k timebase. PCM rates are
 * independent; rate-control queue/duration/period must share source-frame units.
 */
#ifndef BLUEHEAD_AUDIO_TIMELINE_H
#define BLUEHEAD_AUDIO_TIMELINE_H
#include <stdint.h>
#include <math.h>
#define BHT_RATE 48000u
enum { BHT_GENERIC = 0, BHT_MEDIA = 1, BHT_VOICE = 2, BHT_CAPTURE = 3 };
typedef struct {
  double average, ratio;
} BhAudioClock;
typedef struct {
  uint64_t position, arrival;
  double peak;
  int valid;
} BhAudioArrival;
/* Producer-only evidence for a regular media delivery unit. Keep this separate
 * from codec loss evidence: a delayed arrival can never authorize making PCM.
 * Positions here count decoded 48 kHz-equivalent frames, never RTP ticks. */
typedef struct {
  uint64_t start;
  uint32_t unit, count, stable, render_grace;
} BhMediaCadence;
static inline void bht_cadence(BhMediaCadence *h, const BhAudioArrival *last,
                               uint64_t position, uint64_t receipt, uint64_t frequency,
                               uint32_t uncertain) {
  const BhMediaCadence empty = {0, 0, 0, 0, 0};
  if (uncertain || !last->valid || !frequency || !receipt || receipt < last->arrival ||
      position <= last->position || receipt-last->arrival > frequency/10) {
    /* Break the observation window even when a prior estimate happened to
     * match. Repeated/compound gaps must qualify again. */
    *h = empty;
    return;
  }
  uint64_t delta = position-last->position;
  if (delta < BHT_RATE/100 || delta > BHT_RATE*32u/1000u) {
    *h = empty;
    return;
  }
  /* Rounding a non-integral sample rate onto the canonical clock can change
   * successive increments by one frame. Do not let that tolerance walk. */
  if (!h->unit || delta+1 < h->unit || delta > h->unit+1) {
    *h = empty;
    h->unit = (uint32_t)delta;
  }
  if (!h->count) h->start = last->arrival;
  if (++h->count == 8) {
    double elapsed = (double)(receipt-h->start) * BHT_RATE / frequency;
    /* A single late delivery can invalidate timing evidence without changing
     * the observed size of *real* packets. Drop the extra decoder budget at
     * once. Only the render-side guard may survive one marginal window. */
    const double skew = elapsed/h->unit - 8.;
    h->render_grace = h->stable && skew > 1. && skew <= 1.5;
    h->stable = fabs(skew) <= 1.;
    h->count = 0;
  }
}
static inline uint64_t bht_scale(uint64_t frames, uint32_t from, uint32_t to) {
  return frames / from * to + frames % from * to / from;
}
/* Retired PCM is lifetime data. Keep it in a common exact timebase for both
 * the 44.1 and 48 kHz families (56,448,000 Hz, including 384 and 352.8 kHz).
 * Rounding a lifetime counter every time the device changes loses events.
 * Only the exceptional path which retires frames pays for the conversion. */
#define BHT_TICKS_PER_FRAME 1176u
static inline uint64_t bht_duration(uint64_t frames, uint32_t rate) {
  return rate == BHT_RATE ? frames * BHT_TICKS_PER_FRAME
                          : bht_scale(frames, rate, BHT_RATE * BHT_TICKS_PER_FRAME);
}
static inline uint64_t bht_frames(uint64_t ticks) {
  return ticks / BHT_TICKS_PER_FRAME;
}
static inline void bht_clock_reset(BhAudioClock *c, double target) {
  c->average = target;
  c->ratio = 1;
}
static inline double bht_clock_update(BhAudioClock *c, double available, double duration,
                                      double target, double period, double limit) {
  double beta = fmin(.5, duration / period);
  double old = c->average;
  double average = beta * available + (1 - beta) * old;
  c->ratio += (average - old) / (3 * period) + beta * (old - target) / (27 * period);
  c->ratio = fmin(1 + limit, fmax(1 - limit, c->ratio));
  c->average = average;
  return c->ratio;
}
/* Observe original producer timing independently of worker drain scheduling.
 * Only known PCM intervals can measure jitter. Estimated/omitted intervals
 * reanchor through bht_arrival_confident; they are not an exact source clock. */
static inline double bht_arrival(BhAudioArrival *c, uint64_t position, uint64_t arrival,
                                 uint64_t frequency) {
  if (!arrival || !frequency)
    return c->peak;
  if (c->valid && position > c->position && arrival >= c->arrival) {
    double seconds = (double)(arrival - c->arrival) / frequency;
    double late = fmax(0, seconds * BHT_RATE - (double)(position - c->position));
    c->peak = fmax(fmin(late, 4800), c->peak * exp(-seconds / 5));
  } else if (c->valid && position == c->position) {
    return c->peak;
  } else {
    c->peak = 0;
  }
  c->position = position;
  c->arrival = arrival;
  c->valid = 1;
  return c->peak;
}
static inline double bht_arrival_confident(BhAudioArrival *c, uint64_t position,
                                          uint64_t arrival, uint64_t frequency,
                                          uint32_t uncertain) {
  if (!uncertain) return bht_arrival(c, position, arrival, frequency);
  if (!arrival || !frequency || (c->valid && arrival < c->arrival)) return c->peak;
  if (c->valid) c->peak *= exp(-(double)(arrival-c->arrival)/frequency/5);
  c->position = position; c->arrival = arrival; c->valid = 1;
  return c->peak;
}
#endif
